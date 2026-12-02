namespace NotPad.Core;

/// <summary>Resolves the data folder once, at construction, and never again.</summary>
/// <remarks>
/// <para>
/// Resolution order is deliberate: the <c>NOTPAD_DATA_DIR</c> override wins over
/// everything, because it is what makes the test suite safe and what makes a portable install
/// possible. Only then does the per-OS convention apply.
/// </para>
/// <para>
/// <b>The paths are computed eagerly and stored.</b> An earlier shape recomputed them from the
/// environment on every property read, which meant a test that changed the variable mid-run saw
/// a store writing into one folder and a reader looking in another. Reading the environment
/// exactly once, here, removes that whole class of bug.
/// </para>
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

        // The legacy carry-over only applies when the default root is the one about to be used:
        // an environment override or a pointer file means the data is somewhere else entirely.
        var usesDefault = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppConstants.LEGACY_DATA_DIRECTORY_ENVIRONMENT_VARIABLE))
            && ReadPointer(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME)) == null;

        var deferredLegacyRoot = usesDefault ? MigrateLegacyRoot(DefaultRootDirectory) : null;
        PerformPendingMove(DefaultRootDirectory);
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Locked or refused: nothing was lost, and starting with an empty database beside a
            // full one would be far worse than one more run under the old name.
            return legacyRoot;
        }

        RenameIfPresent(defaultRoot, AppConstants.LEGACY_DATABASE_FILE_NAME, AppConstants.DATABASE_FILE_NAME);
        RenameIfPresent(defaultRoot, AppConstants.LEGACY_DATABASE_FILE_NAME + "-wal", AppConstants.DATABASE_FILE_NAME + "-wal");
        RenameIfPresent(defaultRoot, AppConstants.LEGACY_DATABASE_FILE_NAME + "-shm", AppConstants.DATABASE_FILE_NAME + "-shm");
        RenameIfPresent(defaultRoot, AppConstants.LEGACY_DATA_MARKER_FILE_NAME, AppConstants.DATA_MARKER_FILE_NAME);
        RenameIfPresent(
            Path.Combine(defaultRoot, AppConstants.LOGS_DIRECTORY_NAME), AppConstants.LEGACY_LOG_FILE_NAME, AppConstants.LOG_FILE_NAME);

        return null;
    }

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
    private static void PerformPendingMove(string defaultRoot)
    {
        var moveFromPath = Path.Combine(defaultRoot, AppConstants.DATA_MOVE_FROM_FILE_NAME);
        if (!File.Exists(moveFromPath))
        {
            return;
        }

        var from = ReadPointer(moveFromPath);
        var to = ReadPointer(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME));

        try
        {
            if (from != null && to != null
                && !string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(from, AppConstants.DATABASE_FILE_NAME))
                && !File.Exists(Path.Combine(to, AppConstants.DATABASE_FILE_NAME)))
            {
                MoveContents(from, to, defaultRoot);
            }
        }
        finally
        {
            File.Delete(moveFromPath);
        }
    }

    /// <summary>Moves every entry, renaming on the same volume and copying then deleting across volumes.</summary>
    private static void MoveContents(string from, string to, string defaultRoot)
    {
        Directory.CreateDirectory(to);
        var sameAsDefault = string.Equals(Path.GetFullPath(from), Path.GetFullPath(defaultRoot), StringComparison.OrdinalIgnoreCase);

        foreach (var entry in Directory.EnumerateFileSystemEntries(from))
        {
            var name = Path.GetFileName(entry);
            if (sameAsDefault
                && (string.Equals(name, AppConstants.DATA_LOCATION_FILE_NAME, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, AppConstants.DATA_MOVE_FROM_FILE_NAME, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing the marker costs a skipped sweep, never data. Reporting it through a log sink
            // is not possible here: the sink is constructed from these paths.
            Console.Error.WriteLine($"AppPaths - data marker not written - Path={DataMarkerPath} Error={ex.GetType().Name}");
        }
    }

    /// <summary>Environment override first, then the pointer file the installer or the app wrote, then the default.</summary>
    private static string ResolveRootDirectory(string defaultRoot)
    {
        var overridden = Environment.GetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE)
            ?? Environment.GetEnvironmentVariable(AppConstants.LEGACY_DATA_DIRECTORY_ENVIRONMENT_VARIABLE);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return Path.GetFullPath(overridden.Trim());
        }

        var pointed = ReadPointer(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME));
        return pointed != null ? Path.GetFullPath(pointed) : defaultRoot;
    }

    /// <summary>The platform's conventional data folder. Pure: reads the environment, touches no disk.</summary>
    internal static string ResolveDefaultRootDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            return Path.Combine(appData, AppConstants.WINDOWS_DATA_FOLDER_NAME);
        }

        var xdgDataHome = Environment.GetEnvironmentVariable(AppConstants.XDG_DATA_HOME_VARIABLE);
        if (!string.IsNullOrWhiteSpace(xdgDataHome))
        {
            return Path.Combine(Path.GetFullPath(xdgDataHome.Trim()), AppConstants.UNIX_DATA_FOLDER_NAME);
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
}
