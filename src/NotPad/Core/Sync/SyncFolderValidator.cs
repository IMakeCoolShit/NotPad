namespace NotPad.Core.Sync;

/// <summary>Decides whether a folder may be the sync folder: outside the data folder, present and writable.</summary>
/// <remarks>
/// <para>
/// <b>Never inside the data folder, and never around it.</b> Sync writes and deletes files under its folder; pointed
/// at the data folder, or at a parent of it, a pass could reach the database and the attachments.
/// </para>
/// <para>
/// <b>A pass never creates the folder.</b> Only configuring does (<c>createIfMissing</c>). A folder that
/// vanishes later is an unplugged drive or an unmounted share, and recreating it would mirror every note onto the
/// wrong disk.
/// </para>
/// <para>
/// <b>Only configuring probes for write access.</b> The probe creates and deletes a file, which a cloud client
/// (OneDrive, Dropbox) or git would see as activity on every pass. A pass checks presence only; a folder that has
/// become read-only shows up as failed writes in the pass's error count.
/// </para>
/// </remarks>
internal static class SyncFolderValidator
{
    private const string WRITE_PROBE_PREFIX = ".notpad-write-probe-";

    /// <param name="folderPath">The folder to check.</param>
    /// <param name="paths">Where the data folder is.</param>
    /// <param name="createIfMissing">
    /// True when configuring: a missing folder is created and write access is probed. False for a pass: presence only.
    /// </param>
    public static SyncProblem Validate(string folderPath, IAppPaths paths, bool createIfMissing)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return SyncProblem.Disabled;
        }

        string folder;
        string dataRoot;
        try
        {
            folder = Path.GetFullPath(folderPath);
            dataRoot = Path.GetFullPath(paths.RootDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return SyncProblem.FolderMissing;   // not a usable path at all
        }

        if (IsSameOrInside(folder, dataRoot) || IsSameOrInside(dataRoot, folder))
        {
            return SyncProblem.FolderInsideDataRoot;
        }

        if (!Directory.Exists(folder))
        {
            if (!createIfMissing)
            {
                return SyncProblem.FolderMissing;
            }

            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return SyncProblem.FolderNotWritable;
            }
        }

        if (!createIfMissing)
        {
            return SyncProblem.None;
        }

        var probe = Path.Combine(folder, WRITE_PROBE_PREFIX + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return SyncProblem.None;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return SyncProblem.FolderNotWritable;
        }
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or below it. Both must be full paths.</summary>
    public static bool IsSameOrInside(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".")
        {
            return true;
        }

        if (Path.IsPathRooted(relative))
        {
            return false;   // another drive
        }

        return !(relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    /// <summary>Joins <paramref name="relativePath"/> onto <paramref name="root"/>, or null when the result escapes it.</summary>
    public static string? ResolveInside(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(root, relativePath));
        // Path.GetRelativePath compares the way the OS does: ignoring case on Windows.
        return Path.GetRelativePath(root, full) == "." || !IsSameOrInside(full, root) ? null : full;
    }
}