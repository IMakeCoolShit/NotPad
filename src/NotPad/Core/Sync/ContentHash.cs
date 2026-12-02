using System.IO.Hashing;
using System.Text;

namespace NotPad.Core.Sync;

/// <summary>The content hash folder sync compares: XxHash64 of the UTF-8 bytes, a leading byte-order mark ignored.</summary>
/// <remarks>
/// <para>
/// <b>Text and file hash the same way.</b> <see cref="Of"/> encodes the text and hashes it exactly as
/// <see cref="OfFileBytes"/> hashes a file, so a file written from a note always hashes equal to that note, BOM
/// or not. It detects change; it is not a security boundary.
/// </para>
/// </remarks>
internal static class ContentHash
{
    private static readonly UTF8Encoding _encoding = new(encoderShouldEmitUTF8Identifier: false);

    public static long Of(string text) => OfFileBytes(_encoding.GetBytes(text));

    public static long OfFileBytes(ReadOnlySpan<byte> bytes) => unchecked((long)XxHash64.HashToUInt64(WithoutBom(bytes)));

    /// <summary><paramref name="bytes"/> without a leading UTF-8 byte-order mark.</summary>
    public static ReadOnlySpan<byte> WithoutBom(ReadOnlySpan<byte> bytes)
    {
        var preamble = Encoding.UTF8.Preamble;
        return bytes.StartsWith(preamble) ? bytes[preamble.Length..] : bytes;
    }
}