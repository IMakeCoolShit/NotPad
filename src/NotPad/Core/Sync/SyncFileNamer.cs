using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using NotPad.Core.Data;

namespace NotPad.Core.Sync;

/// <summary>Turns a note title and folder name into a file path under the sync folder that no one else owns.</summary>
/// <remarks>
/// <para>
/// <b>One folder level, and never a path from user text.</b> A title becomes one file name and a folder name one
/// directory name; separators, dots-only names, reserved device names and a leading dot are all neutralised, so a
/// name like <c>..\..\evil</c> or <c>.notpad-conflicts</c> stays an ordinary entry inside the sync folder.
/// </para>
/// <para>
/// <b>A name is free only when it is free twice:</b> no other note's row claims it and, when asked, no file holds it.
/// Collisions get <c> (2)</c> to <c> (99)</c>, then the note id, which cannot collide.
/// </para>
/// </remarks>
internal static class SyncFileNamer
{
    private const int MAX_SEGMENT_LENGTH = 120;
    private const int FIRST_NUMBERED_SUFFIX = 2;
    private const int LAST_NUMBERED_SUFFIX = 99;
    private const char REPLACEMENT_CHAR = '_';
    private const string NEUTRALISING_PREFIX = "_";
    private const string HIDDEN_PREFIX = ".";

    private static readonly SearchValues<char> _forbiddenChars = SearchValues.Create("<>:\"/\\|?*\0");

    private static readonly FrozenSet<string> _reservedDeviceNames = FrozenSet.ToFrozenSet(
        [
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The preferred file name for <paramref name="title"/>: sanitised, with the sync extension.</summary>
    public static string BaseName(string title)
    {
        var name = FileNameSanitizer.ToSafeFileName(title, AppConstants.SYNC_FILE_EXTENSION);
        return Neutralise(name);
    }

    /// <summary>The directory a folder's notes go in, or null for unfiled notes. Always a single, ordinary entry.</summary>
    public static string? FolderSegment(string? folderName)
    {
        if (string.IsNullOrEmpty(folderName))
        {
            return null;
        }

        StringBuilder builder = new(Math.Min(folderName.Length, MAX_SEGMENT_LENGTH));
        foreach (var candidate in folderName)
        {
            if (char.IsControl(candidate) || CharUnicodeInfo.GetUnicodeCategory(candidate) == UnicodeCategory.Format)
            {
                continue;
            }

            builder.Append(_forbiddenChars.Contains(candidate) ? REPLACEMENT_CHAR : candidate);
        }

        var segment = builder.ToString().Trim();
        if (segment.Length > MAX_SEGMENT_LENGTH)
        {
            segment = segment[..FileNameSanitizer.WholeCharacterLength(segment, MAX_SEGMENT_LENGTH)];
        }

        // Windows drops trailing dots and spaces, which would turn ".." into a parent reference and "a." into "a".
        segment = segment.TrimEnd('.', ' ');
        return segment.Length == 0 ? NEUTRALISING_PREFIX : Neutralise(segment);
    }

    /// <summary>True when <paramref name="fileName"/> is one of the names <see cref="ChooseAsync"/> could give the note.</summary>
    public static bool IsNameFor(string fileName, string title, Guid noteId)
    {
        var baseName = BaseName(title);
        if (string.Equals(fileName, baseName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var stem = Path.GetFileNameWithoutExtension(baseName);
        var extension = AppConstants.SYNC_FILE_EXTENSION;
        if (string.Equals(fileName, IdName(stem, noteId), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = stem + " (";
        var suffix = ")" + extension;
        if (fileName.Length <= prefix.Length + suffix.Length
            || !fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var number = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - suffix.Length);
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value is >= FIRST_NUMBERED_SUFFIX and <= LAST_NUMBERED_SUFFIX;
    }

    /// <summary>
    /// The first candidate path (relative to <paramref name="root"/>) no other note's row claims and, when
    /// <paramref name="requireFreeOnDisk"/>, no file or directory occupies.
    /// </summary>
    public static async Task<string> ChooseAsync(
        string root,
        string folderKey,
        string? folderSegment,
        string title,
        Guid noteId,
        bool requireFreeOnDisk,
        ISyncStateRepository state,
        CancellationToken cancellationToken = default)
    {
        var baseName = BaseName(title);
        var stem = Path.GetFileNameWithoutExtension(baseName);

        foreach (var fileName in Candidates(baseName, stem, noteId))
        {
            var relative = folderSegment == null ? fileName : Path.Combine(folderSegment, fileName);
            // Rows compare paths with full Unicode case folding ("Über" = "über"), so two notes never alias one file,
            // and a note's own file is still found by name for SyncDecision to adopt.
            if (await IsFreeAsync(root, folderKey, relative, noteId, requireFreeOnDisk, state, cancellationToken))
            {
                return relative;
            }
        }

        // Only reachable if a stranger's file already carries this note's id: add a fresh one.
        var last = IdName(stem + " " + Guid.NewGuid().ToString("N"), noteId);
        return folderSegment == null ? last : Path.Combine(folderSegment, last);
    }

    private static IEnumerable<string> Candidates(string baseName, string stem, Guid noteId)
    {
        yield return baseName;

        for (var suffix = FIRST_NUMBERED_SUFFIX; suffix <= LAST_NUMBERED_SUFFIX; suffix++)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{stem} ({suffix}){AppConstants.SYNC_FILE_EXTENSION}");
        }

        yield return IdName(stem, noteId);
    }

    private static async Task<bool> IsFreeAsync(
        string root, string folderKey, string relative, Guid noteId, bool requireFreeOnDisk, ISyncStateRepository state, CancellationToken cancellationToken)
    {
        if (requireFreeOnDisk)
        {
            var full = Path.Combine(root, relative);
            if (File.Exists(full) || Directory.Exists(full))
            {
                return false;
            }
        }

        return !await state.IsPathTakenAsync(folderKey, relative, noteId, cancellationToken);
    }

    private static string IdName(string stem, Guid noteId) => $"{stem} {noteId:N}{AppConstants.SYNC_FILE_EXTENSION}";

    /// <summary>Prefixes a hidden name or one Windows reserves (judged on the part before the first dot).</summary>
    private static string Neutralise(string name)
    {
        var firstDot = name.IndexOf('.', StringComparison.Ordinal);
        var head = firstDot < 0 ? name : name[..firstDot];

        return name.StartsWith(HIDDEN_PREFIX, StringComparison.Ordinal) || _reservedDeviceNames.Contains(head)
            ? NEUTRALISING_PREFIX + name
            : name;
    }
}