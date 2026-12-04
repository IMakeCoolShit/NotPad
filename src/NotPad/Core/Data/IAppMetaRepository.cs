namespace NotPad.Core.Data;

/// <summary>Typed access to the <c>app_meta</c> key/value table.</summary>
/// <remarks>
/// What the app remembers between runs (active note, window bounds, panel width, font size, capture options), kept in
/// the database so there is no second source of truth. Keys come from the <c>META_KEY_*</c> constants on
/// <see cref="AppConstants"/>.
/// </remarks>
internal interface IAppMetaRepository
{
    public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Upserts. A null value stores SQL NULL rather than deleting the row.</summary>
    public Task SetAsync(string key, string? value, CancellationToken cancellationToken = default);

    /// <summary>Reads and deserialises. Returns null when the key is absent or the JSON no longer parses.</summary>
    public Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken = default) where T : class;

    public Task SetJsonAsync<T>(string key, T value, CancellationToken cancellationToken = default) where T : class;
}
