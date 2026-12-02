using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace NotPad.Core.Data.Ef;

/// <summary>Creates <see cref="NotPadDbContext"/>s for the notes database and runs every unit of work against one.</summary>
/// <remarks>
/// <para>
/// <b>Foreign keys and the busy timeout are connection-string settings, so every connection gets them.</b>
/// <c>foreign_keys</c> defaults to OFF in SQLite and is scoped to the connection: forget it once and <c>ON DELETE CASCADE</c>
/// silently does nothing. WAL persists in the file; EF creates new databases in WAL mode and existing ones already are.
/// </para>
/// <para>
/// <b><see cref="ExecuteAsync{T}"/> moves the work to the thread pool</b> because <c>Microsoft.Data.Sqlite</c> has no real
/// asynchrony: its async methods complete inline, so without the hop every query ran on the UI thread that started it.
/// Provider exceptions are translated to <see cref="DataStoreException"/> here, so no caller sees a SQLite or EF type.
/// </para>
/// </remarks>
internal sealed class NotPadDbContextFactory
{
    private const int BUSY_TIMEOUT_SECONDS = 5;

    /// <summary>SQLite virtual-machine steps between checks of a read's cancellation token.</summary>
    private const int CANCELLATION_CHECK_STEPS = 100;
    private const string WRITE_PROBE_FILE_NAME = ".write-probe";

    private static readonly byte[] _writeProbeContent = [0x6E, 0x78];

    private readonly IAppPaths _paths;
    private readonly DbContextOptions<NotPadDbContext> _options;

    public NotPadDbContextFactory(IAppPaths paths)
    {
        _paths = paths;
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = BUSY_TIMEOUT_SECONDS
        }.ToString();
        _options = new DbContextOptionsBuilder<NotPadDbContext>()
            .UseSqlite(ConnectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options;
    }

    /// <summary>The connection string every connection in the app is opened with.</summary>
    public string ConnectionString { get; }

    /// <summary>A new context; the caller owns and disposes it. Prefer <see cref="ExecuteAsync{T}"/>.</summary>
    public NotPadDbContext CreateContext() => new(_options);

    /// <summary>Runs <paramref name="work"/> on a thread-pool thread against a fresh context, translating store failures.</summary>
    public Task<T> ExecuteAsync<T>(Func<NotPadDbContext, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default) =>
        Task.Run(
            async () =>
            {
                await using var context = CreateContext();
                try
                {
                    return await work(context, cancellationToken);
                }
                catch (Exception exception) when (TryTranslate(exception) is { } translated)
                {
                    throw translated;
                }
            },
            cancellationToken);

    /// <summary>Runs work that returns nothing, as <see cref="ExecuteAsync{T}"/>.</summary>
    public Task ExecuteAsync(Func<NotPadDbContext, CancellationToken, Task> work, CancellationToken cancellationToken = default) =>
        ExecuteAsync<object?>(
            async (context, token) =>
            {
                await work(context, token);
                return null;
            },
            cancellationToken);

    /// <summary>As <see cref="ExecuteAsync{T}"/>, but cancelling the token aborts the running statement. Reads only.</summary>
    /// <remarks>
    /// EF's token does not stop a SQLite statement already stepping, so a search a newer keystroke has superseded would run
    /// to the end. The connection is opened here and <c>sqlite3_interrupt</c> is wired to the token, which stops a running
    /// statement at once. SQLite drops an interrupt that lands while no statement runs, so a progress handler also checks
    /// the token every few steps: a cancel just before a statement starts is not lost. An interrupted write would roll its
    /// transaction back, hence reads only.
    /// </remarks>
    public Task<T> ExecuteReadInterruptibleAsync<T>(
        Func<NotPadDbContext, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default) =>
        Task.Run(
            async () =>
            {
                await using var context = CreateContext();
                await context.Database.OpenConnectionAsync(cancellationToken);
                var connection = (SqliteConnection)context.Database.GetDbConnection();
                await using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));
                SQLitePCL.raw.sqlite3_progress_handler(
                    connection.Handle,
                    CANCELLATION_CHECK_STEPS,
                    static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0,
                    cancellationToken);
                try
                {
                    var result = await work(context, cancellationToken);

                    // A cancel that arrived after the last statement finished still means the caller no longer wants this.
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }
                catch (Exception exception) when (cancellationToken.IsCancellationRequested && FindSqlite(exception) is { } sqlite && DataStoreException.IsInterrupt(sqlite))
                {
                    throw new OperationCanceledException(sqlite.Message, sqlite, cancellationToken);
                }
                catch (Exception exception) when (TryTranslate(exception) is { } translated)
                {
                    throw translated;
                }
                finally
                {
                    // The connection goes back to the pool; the next user must not inherit this token.
                    SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, 0, null, null);
                }
            },
            cancellationToken);

    /// <summary>Releases every pooled connection, and with them the database file and its WAL.</summary>
    public static void ClearPools() => SqliteConnection.ClearAllPools();

    /// <summary>Fails fast, with a message the user can act on, when the data folder cannot be written to.</summary>
    public async Task EnsureWritableAsync(CancellationToken cancellationToken = default)
    {
        var probePath = Path.Combine(_paths.RootDirectory, WRITE_PROBE_FILE_NAME);

        try
        {
            Directory.CreateDirectory(_paths.RootDirectory);
            await File.WriteAllBytesAsync(probePath, _writeProbeContent, cancellationToken);
            File.Delete(probePath);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DataStoreException(
                DataStoreFailure.ReadOnly,
                $"The {AppConstants.APP_NAME} data folder cannot be written to: {_paths.RootDirectory}",
                ex);
        }
        catch (IOException ex)
        {
            throw DataStoreException.From(ex);
        }
    }

    /// <summary>The <see cref="DataStoreException"/> for a SQLite failure anywhere in <paramref name="exception"/>'s chain, or null.</summary>
    internal static DataStoreException? TryTranslate(Exception exception) =>
        exception is DataStoreException ? null : FindSqlite(exception) is { } sqlite ? DataStoreException.From(sqlite) : null;

    private static SqliteException? FindSqlite(Exception? exception)
    {
        while (exception != null)
        {
            if (exception is SqliteException sqlite)
            {
                return sqlite;
            }

            exception = exception.InnerException;
        }

        return null;
    }
}
