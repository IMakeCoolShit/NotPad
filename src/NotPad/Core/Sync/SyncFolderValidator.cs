namespace NotPad.Core.Sync;

/// <summary>Decides whether a folder may be the sync folder: outside the data folder, present and writable.</summary>
/// <remarks>
/// Never inside or around the data folder, or a pass could reach the database. Only configuring creates the folder or
/// probes for write access: a vanished folder is usually an unplugged drive, and a probe on every pass would look like
/// activity to cloud clients.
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
            catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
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
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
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