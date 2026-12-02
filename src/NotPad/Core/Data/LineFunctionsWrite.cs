namespace NotPad.Core.Data;

/// <summary>What a body write does to the stored line functions: keep them, or replace them.</summary>
/// <remarks>
/// A flag beside the value rather than a nullable string, because null is a real value (no functions): a writer that
/// knows nothing about functions keeps them, and one that cleared every function stores null.
/// </remarks>
/// <param name="IsWrite">True to replace the stored value with <paramref name="Encoded"/>.</param>
/// <param name="Encoded">The new value (see <c>LineFunctionCodec</c>), or null for none.</param>
internal readonly record struct LineFunctionsWrite(bool IsWrite, string? Encoded)
{
    public static LineFunctionsWrite Keep => default;

    public static LineFunctionsWrite Set(string? encoded) => new(true, encoded);
}
