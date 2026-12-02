using System.Globalization;

namespace NotPad.Core.Recording;

/// <summary>An <c>.nxrec</c> file is not readable at the byte level.</summary>
/// <remarks>
/// <para>
/// Thrown for a bad file magic, an unsupported major version, or a frame payload whose CRC does
/// not match. It is deliberately <i>not</i> thrown for a truncated file: a recording that was
/// cut short by a crash is the expected case, not an error, and the reader reports it through
/// <c>IsTruncated</c> while still serving every intact frame.
/// </para>
/// <para>
/// <see cref="Offset"/> carries the byte position, because "this recording is corrupt" is a much
/// less useful bug report than "this recording is corrupt at byte 4,182,016".
/// </para>
/// </remarks>
internal sealed class RecordingFormatException(string message, long offset, Exception? innerException = null)
    : Exception(BuildMessage(message, offset), innerException)
{
    /// <summary>Byte offset in the file where the problem was found.</summary>
    public long Offset { get; } = offset;

    private static string BuildMessage(string message, long offset) =>
        $"{message} (at byte offset {offset.ToString(CultureInfo.InvariantCulture)})";
}
