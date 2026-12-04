namespace NotPad.Core.Capture;

/// <summary>
/// Remembers the XDG ScreenCast portal's <c>restore_token</c> between recordings and between runs.
/// </summary>
/// <remarks>
/// The portal's <c>persist_mode</c> token lets the next recording reuse the earlier permission and monitor
/// with no dialog. Synchronous because the only caller is a thread-affine capture thread in the middle of
/// blocking D-Bus calls. The token is not a credential; it lives with the app's state so deleting the data
/// folder forgets it.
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
