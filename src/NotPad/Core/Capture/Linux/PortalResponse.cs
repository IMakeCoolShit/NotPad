using Tmds.DBus.Protocol;

namespace NotPad.Core.Capture.Linux;

/// <summary>The <c>Response</c> signal a portal <c>Request</c> object finishes with.</summary>
/// <remarks>
/// The portal answers with a <c>Response</c> signal carrying a code and results, not a method return.
/// <see cref="Code"/> is kept apart from error replies because a cancel is the user's choice, not a fault.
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
