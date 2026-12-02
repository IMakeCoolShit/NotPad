using Tmds.DBus.Protocol;

namespace NotPad.Core.Capture.Linux;

/// <summary>The <c>Response</c> signal a portal <c>Request</c> object finishes with.</summary>
/// <remarks>
/// <para>
/// Every interactive portal call works the same way: the method returns immediately with the
/// object path of a <c>Request</c>, and the real answer arrives later as a signal on that path
/// carrying a numeric code and a dictionary of results. That two-part shape is why nothing here
/// can be modelled as a plain method return.
/// </para>
/// <para>
/// <see cref="Code"/> is distinguished from an error reply on purpose. A cancelled request is not
/// a failure of this application — the user pressed Cancel, which is a sentence to show them, not
/// a stack trace to log.
/// </para>
/// </remarks>
internal sealed record PortalResponse(uint Code, Dictionary<string, VariantValue> Results)
{
    public bool IsSuccess => Code == PortalNames.RESPONSE_SUCCESS;

    public bool WasCancelled => Code == PortalNames.RESPONSE_CANCELLED;

    /// <summary>The result under <paramref name="key"/>, or null when the portal did not send it.</summary>
    /// <remarks>
    /// Optional rather than required because portal backends genuinely differ in what they
    /// populate: <c>restore_token</c> is absent from a backend that does not implement
    /// persistence, and treating that as a protocol violation would break recording on those
    /// desktops for the sake of a convenience.
    /// </remarks>
    public VariantValue? TryGetResult(string key) =>
        Results.TryGetValue(key, out var value) ? value : (VariantValue?)null;
}
