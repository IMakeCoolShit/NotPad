namespace NotPad.Core.Data;

/// <summary>Typed access to the <c>app_meta</c> key/value table.</summary>
/// <remarks>
/// <para>
/// This is where the handful of things the app remembers between runs live: the active note,
/// window bounds, side-panel width, editor font size and the capture options. A settings file
/// was rejected because it would be a second source of truth that can disagree with the database
/// after a crash.
/// </para>
/// <para>
/// Keys come from the <c>META_KEY_*</c> constants on <see cref="AppConstants"/>. Nothing invents
/// a key at a call site.
/// </para>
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
