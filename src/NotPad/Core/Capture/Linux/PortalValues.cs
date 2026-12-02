using Tmds.DBus.Protocol;

namespace NotPad.Core.Capture.Linux;

/// <summary>Reads the loosely typed values a portal puts in its <c>a{sv}</c> results.</summary>
/// <remarks>
/// <para>
/// <b>Every one of these returns null instead of throwing on a shape it did not expect.</b> The
/// portal results dictionary is a contract between this application and whatever backend the
/// user's desktop happens to ship, and backends genuinely differ: <c>restore_token</c> is absent
/// on backends without persistence, and <c>size</c> is absent from a stream on at least one. A
/// missing or oddly typed value must therefore produce a decision — fall back, ask again, use the
/// whole screen — and not an exception with a D-Bus type name in it.
/// </para>
/// <para>
/// <b><see cref="Unwrap"/> exists because a variant can nest.</b> A value read out of an
/// <c>a{sv}</c> is sometimes handed back still wrapped in its variant, and sometimes wrapped
/// twice by a backend that boxed it again. Peeling until the value is not a variant is the only
/// reading that works against every backend.
/// </para>
/// </remarks>
internal static class PortalValues
{
    private const string FILE_URI_SCHEME = "file";

    /// <summary>How many nested variants are peeled before the value is called malformed.</summary>
    /// <remarks>
    /// A bound rather than a <c>while (true)</c>: this reads data from another process, and a loop
    /// with no ceiling over data someone else controls is how a capture thread spins for ever.
    /// </remarks>
    private const int MAX_VARIANT_NESTING = 8;

    /// <summary>The value inside any number of variant wrappers.</summary>
    internal static VariantValue Unwrap(VariantValue value)
    {
        var unwrapped = value;

        for (var depth = 0; depth < MAX_VARIANT_NESTING && unwrapped.Type == VariantValueType.Variant; depth++)
        {
            unwrapped = unwrapped.GetVariantValue();
        }

        return unwrapped;
    }

    /// <summary>The string under <paramref name="key"/>, or null when it is missing or not a string.</summary>
    internal static string? TryGetString(Dictionary<string, VariantValue> values, string key)
    {
        if (!values.TryGetValue(key, out var raw))
        {
            return null;
        }

        var value = Unwrap(raw);

        return value.Type == VariantValueType.String ? value.GetString() : null;
    }

    /// <summary>
    /// The <c>(ii)</c> pair under <paramref name="key"/> — the shape the ScreenCast portal uses for
    /// a stream's size and position — or null when it is missing or malformed.
    /// </summary>
    internal static (int First, int Second)? TryGetIntPair(Dictionary<string, VariantValue> values, string key)
    {
        if (!values.TryGetValue(key, out var raw))
        {
            return null;
        }

        var value = Unwrap(raw);

        if (value.Type != VariantValueType.Struct || value.Count != 2)
        {
            return null;
        }

        var first = Unwrap(value.GetItem(0));
        var second = Unwrap(value.GetItem(1));

        if (first.Type != VariantValueType.Int32 || second.Type != VariantValueType.Int32)
        {
            return null;
        }

        return (first.GetInt32(), second.GetInt32());
    }

    /// <summary>The local path behind a <c>file://</c> URI from a portal.</summary>
    /// <remarks>
    /// A URI rather than a path because the portal may have exported the file through the document
    /// portal, in which case the real path is inside <c>/run/user/N/doc/</c>. Percent-escaping
    /// matters too: a screenshot written into a directory whose name contains a space comes back
    /// escaped, and opening the escaped form fails with "file not found".
    /// </remarks>
    /// <exception cref="ScreenCaptureException">The portal returned something unreadable.</exception>
    internal static string ResolveFileUri(string uri)
    {
        // The portal always answers with an explicit file:// URI. A bare path is refused on every
        // platform, even where the runtime would happily parse it as one, so the contract is the
        // same on Windows and Linux.
        if (!uri.StartsWith(FILE_URI_SCHEME + "://", StringComparison.Ordinal)
            || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, FILE_URI_SCHEME, StringComparison.Ordinal))
        {
            throw new ScreenCaptureException(
                $"The desktop portal returned '{uri}', which is not a local file this application can read.");
        }

        return parsed.LocalPath;
    }
}
