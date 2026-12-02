using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace NotPad.Tests;

/// <summary>Gives one test class a private, throwaway data folder.</summary>
/// <remarks>
/// <para>
/// <b>No test may ever touch the real user data folder.</b> The whole application resolves its
/// paths from <c>NOTPAD_DATA_DIR</c> when that variable is set, so this fixture points it
/// at a fresh temp directory in its constructor and puts the previous value back in
/// <c>Dispose</c>. Construct it in a test class constructor and dispose it in the class's
/// <c>Dispose</c>, which xUnit runs once per test.
/// </para>
/// <para>
/// An environment variable is process-global, which is why assembly-level parallelisation is
/// disabled above. The alternative — threading an <see cref="IAppPaths"/> through every
/// construction site in every test — was rejected because it would stop the tests from
/// exercising the real resolution logic, which is itself one of the things under test.
/// </para>
/// </remarks>
internal sealed class TestEnvironment : IDisposable
{
    private const int DELETE_ATTEMPTS = 5;
    private const int DELETE_RETRY_DELAY_MS = 50;

    private readonly string? _previousDataDirectory;

    public TestEnvironment()
    {
        _previousDataDirectory = Environment.GetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE);

        RootDirectory = Path.Combine(Path.GetTempPath(), "notpad-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(RootDirectory);
        Environment.SetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE, RootDirectory);

        Paths = new AppPaths();
        Paths.EnsureCreated();

        ConnectionFactory = new NotPadDbContextFactory(Paths);
    }

    /// <summary>The throwaway data folder. Equal to <c>Paths.RootDirectory</c>.</summary>
    public string RootDirectory { get; }

    public AppPaths Paths { get; }

    /// <summary>Tests assert on behaviour, not on log output, so nothing is recorded.</summary>
    public ILogSink Log { get; } = NullLogSink.Instance;

    /// <summary>Points at the throwaway database. Shared so every repository under test sees one file.</summary>
    public NotPadDbContextFactory ConnectionFactory { get; }

    /// <summary>Creates the schema. Call from <c>IAsyncLifetime.InitializeAsync</c>.</summary>
    public Task MigrateAsync(CancellationToken cancellationToken) =>
        new DatabaseMigrator(ConnectionFactory, Log).MigrateAsync(cancellationToken);

    /// <summary>Inserts entity rows straight through Entity Framework in one transaction, bypassing the repositories under test.</summary>
    /// <remarks>
    /// For setup the public API cannot express (a dangling reference, a row the repositories would never write) or would make
    /// slow (thousands of rows, one transaction each).
    /// </remarks>
    public Task InsertRowsAsync(IEnumerable<object> rows, CancellationToken cancellationToken) =>
        ConnectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                context.AddRange(rows);
                await context.SaveChangesAsync(token);
            },
            cancellationToken);

    /// <summary>Absolute path of a scratch file inside the fixture, for import and staging tests.</summary>
    public string CreateScratchFile(string fileName, ReadOnlySpan<byte> content)
    {
        var scratchDirectory = Path.Combine(RootDirectory, "scratch");
        Directory.CreateDirectory(scratchDirectory);

        var path = Path.Combine(scratchDirectory, fileName);
        File.WriteAllBytes(path, content);
        return path;
    }

    public void Dispose()
    {
        // The pool holds the database file open, so it has to go before the directory can.
        NotPadDbContextFactory.ClearPools();

        Environment.SetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE, _previousDataDirectory);
        DeleteDirectoryWithRetries(RootDirectory);
    }

    /// <summary>
    /// SQLite releases its file handles asynchronously through connection pooling, so the first
    /// delete after a repository test can lose a race with the pool. A few short retries clear it.
    /// A directory that still will not go is left behind rather than failing an otherwise passing
    /// test — it is under the OS temp folder and costs nothing.
    /// </summary>
    private static void DeleteDirectoryWithRetries(string path)
    {
        for (var attempt = 1; attempt <= DELETE_ATTEMPTS; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == DELETE_ATTEMPTS)
                {
                    Console.Error.WriteLine($"TestEnvironment - cleanup skipped - Path={path} Error={ex.GetType().Name}: {ex.Message}");
                    return;
                }

                Thread.Sleep(DELETE_RETRY_DELAY_MS);
            }
        }
    }
}
