using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace NotPad.Core;

/// <summary>Turns user text into a file name, and validates names that come back out of the database.</summary>
/// <remarks>
/// <see cref="ToSafeFileName"/> is cosmetic (a Save-As suggestion). <see cref="IsSafeStoredName"/> is a security
/// boundary: stored names are always <c>{guid:N}{ext}</c>, so it is a strict exact-shape check, applied on every call
/// because a tampered database must not make the app write outside its folder.
/// </remarks>
internal static class FileNameSanitizer
{
    private const int GUID_HEX_LENGTH = 32;
    private const int MAX_BASE_NAME_LENGTH = 120;
    private const string FALLBACK_BASE_NAME = "untitled";
    private const char REPLACEMENT_CHAR = '_';

    /// <summary>
    /// Characters that are illegal in a file name on Windows. The list is spelled out rather
    /// than taken from <c>Path.GetInvalidFileNameChars()</c> because that method returns only
    /// <c>'\0'</c> and <c>'/'</c> on Linux, and a name suggested on Linux may well be typed into
    /// a Windows file dialog later.
    /// </summary>
    private static readonly SearchValues<char> _forbiddenNameChars = SearchValues.Create("<>:\"/\\|?*\0");

    /// <summary>
    /// Legacy DOS device names. Windows still resolves these regardless of extension, so
    /// <c>CON.txt</c> opens the console rather than creating a file.
    /// </summary>
    private static readonly FrozenSet<string> _reservedDeviceNames = FrozenSet.ToFrozenSet(
        [
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// As <see cref="ToSafeFileName"/>, for an attachment's display name, which may already end with the extension
    /// (an imported <c>clip.mp4</c>): that ending is not repeated.
    /// </summary>
    internal static string ToSafeAttachmentFileName(string displayName, string extension)
    {
        var ending = NormaliseExtension(extension);
        var withoutExtension = displayName.EndsWith(ending, StringComparison.OrdinalIgnoreCase)
            ? displayName[..^ending.Length]
            : displayName;

        return ToSafeFileName(withoutExtension, extension);
    }

    /// <summary>
    /// Builds a display-friendly file name that is legal on Windows and Linux alike. Never
    /// returns an empty string, a relative-path segment, or a reserved device name.
    /// </summary>
    internal static string ToSafeFileName(string displayName, string extension)
    {
        var safeExtension = NormaliseExtension(extension);
        var baseName = StripUnsafeCharacters(displayName);

        if (baseName.Length > MAX_BASE_NAME_LENGTH)
        {
            baseName = baseName[..WholeCharacterLength(baseName, MAX_BASE_NAME_LENGTH)];
        }

        // Truncation can re-expose a trailing dot or space, which Windows silently strips when
        // creating the file and then fails to find again when opening it.
        baseName = baseName.TrimEnd('.', ' ');

        if (baseName.Length == 0 || _reservedDeviceNames.Contains(baseName))
        {
            baseName = FALLBACK_BASE_NAME;
        }

        return baseName + safeExtension;
    }

    /// <summary>
    /// True when <paramref name="fileName"/> is exactly the machine-generated shape the file
    /// store is allowed to touch: 32 lowercase hex digits followed by a whitelisted extension.
    /// </summary>
    internal static bool IsSafeStoredName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        // A name with any directory content is rejected outright rather than normalised. There is
        // no legitimate reason for one to exist, so there is nothing to be gained by repairing it.
        if (fileName.AsSpan().ContainsAny(_forbiddenNameChars))
        {
            return false;
        }

        var extensionStart = fileName.IndexOf('.');
        if (extensionStart != GUID_HEX_LENGTH)
        {
            return false;
        }

        // The extension must be lowercase, not merely case-insensitively equal to a whitelisted
        // one. The whitelist itself is case-insensitive because it also vets user-supplied import
        // paths, but a stored name always comes out of CreateStoredName, which lowercases. A name
        // in any other shape did not come from this application and is not trusted.
        var extension = fileName.Substring(extensionStart);
        foreach (var candidate in extension.AsSpan(1))
        {
            if (!char.IsAsciiLetterLower(candidate) && !char.IsAsciiDigit(candidate))
            {
                return false;
            }
        }

        if (!IsStorableExtension(extension))
        {
            return false;
        }

        for (var index = 0; index < GUID_HEX_LENGTH; index++)
        {
            if (!char.IsAsciiHexDigitLower(fileName[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Builds the canonical stored name for a new attachment.</summary>
    internal static string CreateStoredName(Guid id, string extension)
    {
        var normalised = NormaliseExtension(extension);
        if (!IsStorableExtension(normalised))
        {
            throw new ArgumentException($"Extension is not an allowed attachment extension: {extension}", nameof(extension));
        }

        return id.ToString("N") + normalised.ToLowerInvariant();
    }

    /// <summary>A non-empty, bounded, non-executable extension. Any file kind may be stored under one.</summary>
    internal static bool IsStorableExtension(string extension) =>
        extension.Length > 1
        && extension.Length <= AppConstants.MAX_STORED_EXTENSION_LENGTH + 1
        && !AppConstants.BlockedAttachmentExtensions.Contains(extension);

    /// <summary>
    /// The longest length up to <paramref name="maxLength"/> that does not end between the two halves of a surrogate
    /// pair. A lone half is accepted on disk but stored as U+FFFD by SQLite, so the file is never found again.
    /// </summary>
    internal static int WholeCharacterLength(string text, int maxLength) =>
        text.Length > maxLength && char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : Math.Min(text.Length, maxLength);

    private static string StripUnsafeCharacters(string displayName)
    {
        StringBuilder builder = new(Math.Min(displayName.Length, MAX_BASE_NAME_LENGTH));

        for (var index = 0; index < displayName.Length; index++)
        {
            var candidate = displayName[index];
            if (char.IsSurrogate(candidate))
            {
                // A pair is kept whole; an unpaired half is dropped (see WholeCharacterLength).
                if (char.IsHighSurrogate(candidate) && index + 1 < displayName.Length && char.IsLowSurrogate(displayName[index + 1]))
                {
                    builder.Append(candidate).Append(displayName[++index]);
                }

                continue;
            }

            // Control characters (Cc) and format characters (Cf) both go. Cf is the one that was
            // missing: U+202E RIGHT-TO-LEFT OVERRIDE is not a control character, survived this
            // filter, and is the classic filename-spoofing primitive — it makes "gpj.exe" render
            // as "exe.jpg" in the Save-As dialog this name is suggested into.
            if (char.IsControl(candidate) || CharUnicodeInfo.GetUnicodeCategory(candidate) == UnicodeCategory.Format)
            {
                continue;
            }

            builder.Append(_forbiddenNameChars.Contains(candidate) ? REPLACEMENT_CHAR : candidate);
        }

        // A name made only of dots is "." or ".." — both are directory references, not files.
        var stripped = builder.ToString().Trim().TrimEnd('.', ' ');
        return stripped.TrimStart('.').Length == 0 ? string.Empty : stripped;
    }

    private static string NormaliseExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return string.Empty;
        }

        var trimmed = extension.Trim();
        if (trimmed[0] != '.')
        {
            trimmed = $".{trimmed}";
        }

        foreach (var candidate in trimmed.AsSpan(1))
        {
            if (!char.IsAsciiLetterOrDigit(candidate))
            {
                throw new ArgumentException($"Extension contains a character that is not a letter or digit: {extension}", nameof(extension));
            }
        }

        return trimmed.ToLowerInvariant();
    }
}
