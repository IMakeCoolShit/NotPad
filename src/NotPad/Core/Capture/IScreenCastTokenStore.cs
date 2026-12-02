namespace NotPad.Core.Capture;

/// <summary>
/// Remembers the XDG ScreenCast portal's <c>restore_token</c> between recordings and between runs.
/// </summary>
/// <remarks>
/// <para>
/// <b>Without this, Wayland users approve a screen-share dialog before every single recording.</b>
/// The portal issues a token when a session is started with <c>persist_mode</c>, and handing the
/// same token back means the next <c>SelectSources</c> reuses the earlier permission and the same
/// monitor, with no dialog at all. That is the difference between a recording shortcut that works
/// and one that costs two clicks every time.
/// </para>
/// <para>
/// <b>Synchronous on purpose.</b> The only caller is a capture backend on a thread-affine capture
/// thread, in the middle of a sequence of blocking D-Bus calls. An async pair here would be
/// awaited synchronously at the one call site, which is the same blocking with more ceremony.
/// </para>
/// <para>
/// The token is a portal handle, not a credential: it identifies a permission grant to the user's
/// own portal and is useless to anything else. It is nonetheless stored with the rest of the app's
/// state rather than in a file of its own, so that deleting the data folder forgets it.
/// </para>
/// </remarks>
internal interface IScreenCastTokenStore
{
    /// <summary>The stored token, or null when there is none. Never throws.</summary>
    public string? Read();

    /// <summary>Stores a token, or clears it when <paramref name="token"/> is null. Never throws.</summary>
    public void Write(string? token);
}

/// <summary>The store for a context that has no database: tests, and the factory's default.</summary>
/// <remarks>
/// Remembering nothing is a correct implementation. A session with no token simply shows the
/// screen-share dialog, which is what a first-ever recording does anyway.
/// </remarks>
internal sealed class NullScreenCastTokenStore : IScreenCastTokenStore
{
    internal static readonly NullScreenCastTokenStore Instance = new();

    private NullScreenCastTokenStore()
    {
    }

    public string? Read() => null;

    public void Write(string? token)
    {
        // Deliberately nothing. See the class remarks.
    }
}
