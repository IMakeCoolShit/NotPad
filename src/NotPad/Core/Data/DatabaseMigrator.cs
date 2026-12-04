using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using NotPad.Core.Data.Ef;

namespace NotPad.Core.Data;

/// <summary>Brings the notes database up to date through Entity Framework migrations.</summary>
internal sealed class DatabaseMigrator(NotPadDbContextFactory connectionFactory, ILogSink log)
{
    /// <summary>True when this run created the database rather than opening an existing one.</summary>
    /// <remarks>
    /// The startup orphan sweep must not run on such a pass: a brand-new database lists no attachments, so every file already
    /// in <c>attachments/</c> would look orphaned.
    /// </remarks>
    public bool CreatedDatabaseThisRun { get; private set; }

    /// <summary>Applies every pending migration. On a current database it only reads.</summary>
    /// <exception cref="DataStoreException"><see cref="DataStoreFailure.SchemaTooNew"/> when a newer build migrated the database.</exception>
    public Task MigrateAsync(CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                CreatedDatabaseThisRun = !await context.GetService<IRelationalDatabaseCreator>().ExistsAsync(token);

                // An older build must refuse a database a newer one migrated rather than run against a schema it does not know.
                var known = context.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
                if (!CreatedDatabaseThisRun
                    && (await context.Database.GetAppliedMigrationsAsync(token)).FirstOrDefault(applied => !known.Contains(applied)) is { } unknown)
                {
                    throw DataStoreException.ForNewerSchema(unknown);
                }

                var pending = (await context.Database.GetPendingMigrationsAsync(token)).ToList();
                if (pending.Count == 0)
                {
                    return;
                }

                await context.Database.MigrateAsync(token);
                foreach (var migration in pending)
                {
                    log.Info($"DatabaseMigrator - applied - Migration={migration}");
                }
            },
            cancellationToken);
}
