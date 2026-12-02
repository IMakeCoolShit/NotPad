using System.Text;

namespace NotPad.Core.Storage;

/// <summary>Writes a user's file through a same-directory temp and atomically swaps it in.</summary>
/// <remarks>
/// A crash, power loss or full disk mid-write leaves the original file intact rather than truncated: the target is
/// untouched until the final swap, and the temp is flushed to disk before it. <c>File.Replace</c> keeps the
/// destination's ACLs; only the rare <c>Move</c> fallback (file systems without Replace) lets the file inherit the
/// directory's defaults. Used for files the user owns — notes saved to disk and the folder-sync mirror — not for the
/// huge-file editor, which edits in place with no temp.
/// </remarks>
internal static class AtomicFile
{
    private const string TEMP_PREFIX = ".";
    private const string TEMP_EXTENSION = ".tmp";

    public static Task WriteTextAsync(
        string fullPath, Encoding encoding, Action<TextWriter> write, CancellationToken cancellationToken) =>
        WriteCoreAsync(fullPath, encoding, write, backupPath: null, cancellationToken);

    public static Task WriteAllTextAsync(string fullPath, string text, Encoding encoding, CancellationToken cancellationToken) =>
        WriteCoreAsync(fullPath, encoding, writer => writer.Write(text), backupPath: null, cancellationToken);

    /// <summary>
    /// Like <see cref="WriteAllTextAsync"/>, but the file that was swapped out is kept at <paramref name="backupPath"/>
    /// (same directory) instead of discarded, so the caller can check what it actually replaced.
    /// </summary>
    /// <returns>True when a backup was taken; false when there was no file to replace or the file system cannot keep one.</returns>
    public static Task<bool> WriteAllTextKeepingReplacedAsync(
        string fullPath, string text, Encoding encoding, string backupPath, CancellationToken cancellationToken) =>
        WriteCoreAsync(fullPath, encoding, writer => writer.Write(text), backupPath, cancellationToken);

    /// <summary>Atomically puts <paramref name="temp"/> in place of <paramref name="target"/>.</summary>
    public static void ReplaceOrMove(string temp, string target) => ReplaceOrMove(temp, target, backupPath: null);

    private static async Task<bool> WriteCoreAsync(
        string fullPath, Encoding encoding, Action<TextWriter> write, string? backupPath, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(fullPath) ?? ".";
        var temp = Path.Combine(directory, TEMP_PREFIX + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + TEMP_EXTENSION);

        try
        {
            await using (FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, AppConstants.FILE_STREAM_BUFFER_BYTES, FileOptions.Asynchronous))
            await using (StreamWriter writer = new(stream, encoding))
            {
                write(writer);
                await writer.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);   // durability: the bytes are on disk before the swap
            }

            return ReplaceOrMove(temp, fullPath, backupPath);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Swaps <paramref name="temp"/> in; true when the replaced file was kept at <paramref name="backupPath"/>.</summary>
    private static bool ReplaceOrMove(string temp, string target, string? backupPath)
    {
        if (!File.Exists(target))
        {
            File.Move(temp, target);   // a brand-new file: nothing to replace
            return false;
        }

        try
        {
            File.Replace(temp, target, backupPath, ignoreMetadataErrors: true);
            return backupPath != null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // File.Replace needs both files on one volume and can be unsupported on some file systems.
            File.Move(temp, target, overwrite: true);
            return false;
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort — a leftover temp is harmless next to the real file.
        }
    }
}
