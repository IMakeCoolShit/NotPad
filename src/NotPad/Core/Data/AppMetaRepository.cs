using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NotPad.Core.Data.Ef;

namespace NotPad.Core.Data;

/// <summary>Upserting key/value access to <c>app_meta</c>, plus a JSON convenience layer.</summary>
/// <remarks>
/// <para>
/// <b>Unparseable JSON returns null instead of throwing.</b> Everything stored through
/// <see cref="SetJsonAsync"/> is a remembered convenience — window bounds, capture options —
/// and none of it is worth failing startup over. If the shape changed between builds, or the row
/// was truncated by a crash mid-write, the correct behaviour is to fall back to the default and
/// let the next save overwrite it. That is a logged decision, not a swallowed error, but the log
/// sink is not a dependency here: the caller decides whether a missing preference is interesting.
/// </para>
/// </remarks>
internal sealed class AppMetaRepository(NotPadDbContextFactory connectionFactory) : IAppMetaRepository
{
    /// <summary>Cached because constructing options per call allocates a fresh converter cache each time.</summary>
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.AppMeta
                .Where(meta => meta.Key == key)
                .Select(meta => meta.Value)
                .FirstOrDefaultAsync(token),
            cancellationToken);

    /// <remarks>
    /// Updates the row and inserts it only when the update found none, in one transaction: the update takes the write lock,
    /// so no other writer can insert the key between the two statements.
    /// </remarks>
    public Task SetAsync(string key, string? value, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                var updated = await context.AppMeta
                    .Where(meta => meta.Key == key)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(meta => meta.Value, value), token);
                if (updated == 0)
                {
                    context.AppMeta.Add(new AppMetaEntity { Key = key, Value = value });
                    await context.SaveChangesAsync(token);
                }

                await transaction.CommitAsync(token);
            },
            cancellationToken);

    public async Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
    {
        var stored = await GetAsync(key, cancellationToken);
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(stored, _jsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // The stored shape predates this build, or a crash truncated the row. A remembered
            // preference is not worth failing over: the caller falls back to its default and the
            // next save replaces the row.
            //
            // NotSupportedException is here because JsonException is not the only way this fails:
            // a shape the serialiser cannot construct throws that instead, and this method is
            // called during the startup layout restore, where an escaping exception is a dialog
            // that says the application could not start.
            return null;
        }
    }

    public Task SetJsonAsync<T>(string key, T value, CancellationToken cancellationToken = default) where T : class =>
        SetAsync(key, JsonSerializer.Serialize(value, _jsonOptions), cancellationToken);
}
