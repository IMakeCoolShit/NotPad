using System.Globalization;

namespace NotPad.Core.Recording;

/// <summary>An <c>.nxrec</c> file is not readable at the byte level.</summary>
/// <remarks>
/// Thrown for a bad magic, an unsupported major version or a payload CRC mismatch, never for a
/// truncated file: a crash-truncated recording is expected and reported through <c>IsTruncated</c>.
/// <see cref="Offset"/> is the byte position of the fault.
/// </remarks>
internal sealed class RecordingFormatException(string message, long offset, Exception? innerException = null)
    : Exception(BuildMessage(message, offset), innerException)
{
    /// <summary>Byte offset in the file where the problem was found.</summary>
    public long Offset { get; } = offset;

    private static string BuildMessage(string message, long offset) =>
        $"{message} (at byte offset {offset.ToString(CultureInfo.InvariantCulture)})";
}
