namespace NotPad.Core;

/// <summary>Resolves the data folder once, at construction, and never again.</summary>
/// <remarks>
/// <c>NOTPAD_DATA_DIR</c> wins over the per-OS convention; it is what keeps tests and portable installs safe.
/// The paths are read from the environment once and stored, so a reader and a writer can never disagree on the folder.
/// </remarks>
internal sealed class AppPaths : IAppPaths
{
    /// <summary>Human-readable, because the first person to find this file will be a user.</summary>
    private const string MARKER_CONTENT =
        "This folder holds NotPad notes, screenshots and recordings. Deleting it deletes them.\n";

    public AppPaths()
        : this(ResolveDefaultRootDirectory())
    {
    }

    /// <summary>Test seam: the default root is where the pointer files live, so tests supply a scratch one.</summary>
    internal AppPaths(string defaultRoot)
    {
        DefaultRootDirectory = defaultRoot;

        // First, because a move that fails takes the pointer file back, and that decides everything below.
        PerformPendingMove(DefaultRootDirectory);

        // The legacy carry-over only applies when the default root is the one about to be used:
        // an environment override or a pointer file means the data is somewhere else entirely.
        var usesDefault = ResolveOverrideDirectory() == null
            && ReadPointer(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME)) == null;

        var deferredLegacyRoot = usesDefault ? MigrateLegacyRoot(DefaultRootDirectory) : null;
        RootDirectory = deferredLegacyRoot ?? ResolveRootDirectory(DefaultRootDirectory);

        // A deferred carry-over means this run lives in the old folder, so it must also use the
        // old file names inside it; a fresh notpad.db beside a full notpadextra.db would be an
        // empty application on top of the user's real notes.
        var legacyNames = deferredLegacyRoot != null;
        DatabasePath = Path.Combine(RootDirectory, legacyNames ? AppConstants.LEGACY_DATABASE_FILE_NAME : AppConstants.DATABASE_FILE_NAME);
        AttachmentsDirectory = Path.Combine(RootDirectory, AppConstants.ATTACHMENTS_DIRECTORY_NAME);
        OriginalsDirectory = Path.Combine(AttachmentsDirectory, AppConstants.ORIGINALS_DIRECTORY_NAME);
        ThumbnailsDirectory = Path.Combine(RootDirectory, AppConstants.THUMBNAILS_DIRECTORY_NAME);
        TempDirectory = Path.Combine(RootDirectory, AppConstants.TEMP_DIRECTORY_NAME);
        OrphansDirectory = Path.Combine(TempDirectory, AppConstants.ORPHANS_DIRECTORY_NAME);
        ConflictsDirectory = Path.Combine(RootDirectory, AppConstants.CONFLICTS_DIRECTORY_NAME);
        DataMarkerPath = Path.Combine(RootDirectory, legacyNames ? AppConstants.LEGACY_DATA_MARKER_FILE_NAME : AppConstants.DATA_MARKER_FILE_NAME);

        var logsDirectory = Path.Combine(RootDirectory, AppConstants.LOGS_DIRECTORY_NAME);
        LogFilePath = Path.Combine(logsDirectory, legacyNames ? AppConstants.LEGACY_LOG_FILE_NAME : AppConstants.LOG_FILE_NAME);
        CrashLogPath = Path.Combine(logsDirectory, AppConstants.CRASH_LOG_FILE_NAME);
        UserDictionaryPath = Path.Combine(RootDirectory, AppConstants.USER_DICTIONARY_FILE_NAME);
    }

    public string RootDirectory { get; }

    public string DefaultRootDirectory { get; }

    public void ScheduleMove(string newRoot)
    {
        var target = Path.GetFullPath(newRoot);
        Directory.CreateDirectory(DefaultRootDirectory);
        File.WriteAllText(Path.Combine(DefaultRootDirectory, AppConstants.DATA_MOVE_FROM_FILE_NAME), RootDirectory);
        File.WriteAllText(Path.Combine(DefaultRootDirectory, AppConstants.DATA_LOCATION_FILE_NAME), target);
    }

    /// <summary>
    /// The one-time carry-over from the folder the application used under its old name: the
    /// sibling <c>NotpadExtra</c> (or <c>notpadextra</c>) folder becomes the new default root, and
    /// the database, marker and log inside it take their new names. Runs before anything opens.
    /// </summary>
    /// <returns>
    /// Null when there is nothing to carry over or the carry-over succeeded. The legacy root when
    /// it exists but could not be moved right now, typically because the old build still has the
    /// database open: this run then uses the legacy folder as it is, and the next start tries again.
    /// </returns>
    private static string? MigrateLegacyRoot(string defaultRoot)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(defaultRoot));
        if (parent == null)
        {
            return null;
        }

        var legacyRoot = Path.Combine(
            parent,
            OperatingSystem.IsWindows() ? AppConstants.LEGACY_WINDOWS_DATA_FOLDER_NAME : AppConstants.LEGACY_UNIX_DATA_FOLDER_NAME);

        if (!File.Exists(Path.Combine(legacyRoot, AppConstants.LEGACY_DATABASE_FILE_NAME))
            || File.Exists(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME)))
        {
            return null;
        }

        try
        {
            if (Directory.Exists(defaultRoot))
            {
                // The installer may already have created the new folder; move the contents into it.
                MoveContents(legacyRoot, defaultRoot, defaultRoot);
                TryDeleteEmptyDirectory(legacyRoot);
            }
            else
            {
                Directory.Move(legacyRoot, defaultRoot);
            }
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            // Locked or refused: nothing was lost, and starting with an empty database beside a
            // full one would be far worse than one more run under the old name.
            return legacyRoot;
        }

        AdoptCurrentFileNames(defaultRoot);
        return null;
    }

    /// <summary>Gives the database, marker and log in <paramref name="root"/> their current names.</summary>
    private static void AdoptCurrentFileNames(string root)
    {
        RenameIfPresent(root, AppConstants.LEGACY_DATABASE_FILE_NAME, AppConstants.DATABASE_FILE_NAME);
        RenameIfPresent(root, AppConstants.LEGACY_DATABASE_FILE_NAME + "-wal", AppConstants.DATABASE_FILE_NAME + "-wal");
        RenameIfPresent(root, AppConstants.LEGACY_DATABASE_FILE_NAME + "-shm", AppConstants.DATABASE_FILE_NAME + "-shm");
        RenameIfPresent(root, AppConstants.LEGACY_DATA_MARKER_FILE_NAME, AppConstants.DATA_MARKER_FILE_NAME);
        RenameIfPresent(
            Path.Combine(root, AppConstants.LOGS_DIRECTORY_NAME), AppConstants.LEGACY_LOG_FILE_NAME, AppConstants.LOG_FILE_NAME);
    }

    private static bool HasDatabase(string root) =>
        File.Exists(Path.Combine(root, AppConstants.DATABASE_FILE_NAME))
        || File.Exists(Path.Combine(root, AppConstants.LEGACY_DATABASE_FILE_NAME));

    private static bool IsDatabaseFile(string name) =>
        name.StartsWith(AppConstants.DATABASE_FILE_NAME, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(AppConstants.LEGACY_DATABASE_FILE_NAME, StringComparison.OrdinalIgnoreCase);

    private static void RenameIfPresent(string directory, string oldName, string newName)
    {
        var oldPath = Path.Combine(directory, oldName);
        var newPath = Path.Combine(directory, newName);
        if (File.Exists(oldPath) && !File.Exists(newPath))
        {
            File.Move(oldPath, newPath);
        }
    }

    private static void TryDeleteEmptyDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (IOException)
        {
            // A stray handle; harmless, and the folder is empty.
        }
    }

    /// <summary>
    /// Runs before any path is handed out: if a move was scheduled and the source still holds the
    /// database while the destination does not, the whole folder is moved now, with nothing open.
    /// </summary>
    /// <remarks>
    /// A move that fails part-way is undone and the pointer goes back to the old folder: the data
    /// stays where it was, and the user can schedule the move again. The schedule is only forgotten
    /// once the pointer is right, so a crash in between retries on the next start.
    /// </remarks>
    private static void PerformPendingMove(string defaultRoot)
    {
        var moveFromPath = Path.Combine(defaultRoot, AppConstants.DATA_MOVE_FROM_FILE_NAME);
        if (!File.Exists(moveFromPath))
        {
            return;
        }

        var locationPath = Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME);
        var from = ReadPointer(moveFromPath);
        var to = ReadPointer(locationPath);

        if (from != null && to != null
            && !string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)
            && HasDatabase(from)
            && !HasDatabase(to))
        {
            try
            {
                // The new folder is only ever read with the current names.
                AdoptCurrentFileNames(from);
                MoveContents(from, to, defaultRoot);
            }
            catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
            {
                Console.Error.WriteLine($"AppPaths - data move abandoned - From={from} To={to} Error={exception.GetType().Name}");
                RestorePointer(locationPath, from, defaultRoot);
            }
        }

        File.Delete(moveFromPath);
    }

    /// <summary>Points the application back at <paramref name="from"/> after a move that did not happen.</summary>
    private static void RestorePointer(string locationPath, string from, string defaultRoot)
    {
        // No pointer for the default root, nor for a folder still holding only the old database
        // name: that is the old-name folder, and the carry-over at start-up is what finds it.
        if (string.Equals(Path.GetFullPath(from), Path.GetFullPath(defaultRoot), StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Path.Combine(from, AppConstants.DATABASE_FILE_NAME)))
        {
            File.Delete(locationPath);
        }
        else
        {
            File.WriteAllText(locationPath, from);
        }
    }

    /// <summary>Moves every entry, renaming on the same volume and copying then deleting across volumes.</summary>
    /// <remarks>
    /// The database goes last, so a failure always leaves it in <paramref name="from"/>; whatever had
    /// already gone across is brought back before the failure is rethrown.
    /// </remarks>
    private static void MoveContents(string from, string to, string defaultRoot)
    {
        Directory.CreateDirectory(to);
        var sameAsDefault = string.Equals(Path.GetFullPath(from), Path.GetFullPath(defaultRoot), StringComparison.OrdinalIgnoreCase);
        var entries = Directory.EnumerateFileSystemEntries(from).OrderBy(entry => IsDatabaseFile(Path.GetFileName(entry))).ToList();
        var started = new List<string>();

        try
        {
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (sameAsDefault
                    && (string.Equals(name, AppConstants.DATA_LOCATION_FILE_NAME, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, AppConstants.DATA_MOVE_FROM_FILE_NAME, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                started.Add(name);
                var destination = Path.Combine(to, name);
                if (Directory.Exists(entry))
                {
                    try
                    {
                        Directory.Move(entry, destination);
                    }
                    catch (IOException)
                    {
                        CopyDirectory(entry, destination);
                        Directory.Delete(entry, recursive: true);
                    }
                }
                else
                {
                    File.Move(entry, destination, overwrite: true);
                }
            }
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            for (var index = started.Count - 1; index >= 0; index--)
            {
                MoveBack(Path.Combine(to, started[index]), Path.Combine(from, started[index]));
            }

            throw;
        }
    }

    /// <summary>Returns one entry to where it came from. Best effort: what cannot come back stays, intact, where it went.</summary>
    private static void MoveBack(string moved, string original)
    {
        try
        {
            if (Directory.Exists(moved))
            {
                // A copy fallback can fail half-deleted, so the original may exist with gaps.
                CopyMissingFiles(moved, original);
                Directory.Delete(moved, recursive: true);
            }
            else if (File.Exists(moved) && !File.Exists(original))
            {
                File.Move(moved, original);
            }
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            Console.Error.WriteLine($"AppPaths - entry not moved back - Path={moved} Error={exception.GetType().Name}");
        }
    }

    private static void CopyMissingFiles(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            if (!File.Exists(target))
            {
                File.Copy(file, target);
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(from))
        {
            CopyMissingFiles(directory, Path.Combine(to, Path.GetFileName(directory)));
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(from))
        {
            CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
        }
    }

    private static string? ReadPointer(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var text = File.ReadAllText(path).Trim();
        return text.Length == 0 ? null : text;
    }

    public string DatabasePath { get; }

    public string AttachmentsDirectory { get; }

    public string OriginalsDirectory { get; }

    public string ThumbnailsDirectory { get; }

    public string TempDirectory { get; }

    public string OrphansDirectory { get; }

    public string ConflictsDirectory { get; }

    public string LogFilePath { get; }

    public string CrashLogPath { get; }

    public string DataMarkerPath { get; }

    public string UserDictionaryPath { get; }

    public string GetThumbnailPath(Guid attachmentId) =>
        Path.Combine(ThumbnailsDirectory, attachmentId.ToString("N") + AppConstants.PNG_EXTENSION);

    public void EnsureCreated()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(AttachmentsDirectory);
        Directory.CreateDirectory(ThumbnailsDirectory);
        Directory.CreateDirectory(TempDirectory);
        Directory.CreateDirectory(OrphansDirectory);
        Directory.CreateDirectory(ConflictsDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(LogFilePath)!);

        WriteDataMarker();
    }

    public bool LooksLikeDataRoot() => File.Exists(DataMarkerPath) || File.Exists(DatabasePath);

    /// <summary>
    /// Writes the marker that tells the startup sweeps this folder is ours to reconcile.
    /// </summary>
    /// <remarks>
    /// Best effort by design. A root that cannot take the marker will simply not be swept, which
    /// is the safe direction, and the write probe in the connection factory is the check that is
    /// allowed to fail startup.
    /// </remarks>
    private void WriteDataMarker()
    {
        if (File.Exists(DataMarkerPath))
        {
            return;
        }

        try
        {
            File.WriteAllText(DataMarkerPath, MARKER_CONTENT);
        }
        catch (Exception ex) when (ExceptionFilters.IsFileAccessFailure(ex))
        {
            // Losing the marker costs a skipped sweep, never data. Reporting it through a log sink
            // is not possible here: the sink is constructed from these paths.
            Console.Error.WriteLine($"AppPaths - data marker not written - Path={DataMarkerPath} Error={ex.GetType().Name}");
        }
    }

    /// <summary>Environment override first, then the pointer file the installer or the app wrote, then the default.</summary>
    private static string ResolveRootDirectory(string defaultRoot)
    {
        var overridden = ResolveOverrideDirectory();
        if (overridden != null)
        {
            return Path.GetFullPath(overridden);
        }

        var pointed = ReadPointer(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME));
        return pointed != null ? Path.GetFullPath(pointed) : defaultRoot;
    }

    /// <summary>
    /// The crash log's path, read from the environment and the pointer file only. Unlike the
    /// constructor it never moves or renames anything, so it is safe while the application runs.
    /// </summary>
    internal static string ResolveCrashLogPath(string defaultRoot) =>
        Path.Combine(ResolveRootDirectory(defaultRoot), AppConstants.LOGS_DIRECTORY_NAME, AppConstants.CRASH_LOG_FILE_NAME);

    /// <summary>
    /// The environment override, trimmed: the first of the current and the legacy variable that is
    /// not blank, or null. Blank counts as unset, so an empty current variable never hides the legacy one.
    /// </summary>
    internal static string? ResolveOverrideDirectory() =>
        new[]
        {
            Environment.GetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE),
            Environment.GetEnvironmentVariable(AppConstants.LEGACY_DATA_DIRECTORY_ENVIRONMENT_VARIABLE),
        }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    /// <summary>The platform's conventional data folder. Pure: reads the environment, touches no disk.</summary>
    internal static string ResolveDefaultRootDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            return Path.Combine(appData, AppConstants.WINDOWS_DATA_FOLDER_NAME);
        }

        var xdgDataHome = ValidXdgDataHome(Environment.GetEnvironmentVariable(AppConstants.XDG_DATA_HOME_VARIABLE));
        if (xdgDataHome != null)
        {
            return Path.Combine(xdgDataHome, AppConstants.UNIX_DATA_FOLDER_NAME);
        }

        // SpecialFolder.UserProfile is $HOME on Unix and never empty in a real session, but it does
        // come back empty in some container and service contexts. Falling back to the current
        // directory keeps the app usable there instead of writing to the filesystem root.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Directory.GetCurrentDirectory();
        }

        return Path.Combine(home, AppConstants.XDG_DATA_HOME_FALLBACK_RELATIVE_PATH, AppConstants.UNIX_DATA_FOLDER_NAME);
    }

    /// <summary>
    /// <paramref name="value"/>, normalised, when it is an absolute path; otherwise null. The XDG
    /// spec makes a relative value invalid, and resolving it would move the data with the working directory.
    /// </summary>
    internal static string? ValidXdgDataHome(string? value)
    {
        var trimmed = value?.Trim();
        return !string.IsNullOrEmpty(trimmed) && Path.IsPathFullyQualified(trimmed) ? Path.GetFullPath(trimmed) : null;
    }
}
