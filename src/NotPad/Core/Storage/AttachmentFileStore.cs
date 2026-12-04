using System.Globalization;

namespace NotPad.Core.Storage;

/// <summary>Atomic, name-validated file storage under <c>attachments/</c>.</summary>
/// <remarks>
/// <see cref="GetFullPath"/> checks the name's exact <c>{guid:N}{ext}</c> shape and then re-checks the fully resolved
/// path against the attachments folder, so relaxing the pattern later cannot open a traversal.
/// </remarks>
internal sealed class AttachmentFileStore(IAppPaths paths, ILogSink log) : IAttachmentFileStore
{
    private const string STAGING_EXTENSION = ".part";
    private const int ERROR_NOT_SAME_DEVICE = 17;
    private const int EXDEV = 18;

    /// <summary>
    /// How old a file must be before a sweep may touch it.
    /// </summary>
    /// <remarks>
    /// A recording is capped at <c>RecordingFormat.MAX_RECORDING_SECONDS</c>, ten minutes, and the
    /// gap between committing bytes into <c>attachments/</c> and inserting the row is two database
    /// round trips. An hour cannot mistake either for the leftovers of a dead process, and it is
    /// short enough that a genuine leftover is gone by the following session.
    /// </remarks>
    private const int SWEEP_MINIMUM_AGE_HOURS = 1;

    /// <summary>How long a quarantined orphan is kept before it is hard-deleted.</summary>
    /// <remarks>
    /// Long enough for the user to notice their screenshots have gone and restore the database
    /// they lost; short enough that a mistaken sweep does not keep a copy of every attachment for
    /// ever. Nothing prompts them, so this is the entire recovery window.
    /// </remarks>
    private const int QUARANTINE_RETENTION_DAYS = 7;

    /// <summary>Windows path comparison is case-insensitive; Linux is not. Getting this backwards
    /// on Linux would let two distinct files be treated as one.</summary>
    private static readonly StringComparison _pathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string GetFullPath(string fileName)
    {
        if (!FileNameSanitizer.IsSafeStoredName(fileName))
        {
            throw new ArgumentException($"Not a valid stored attachment file name: {fileName}", nameof(fileName));
        }

        var root = Path.GetFullPath(paths.AttachmentsDirectory);
        var resolved = Path.GetFullPath(Path.Combine(root, fileName));

        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!resolved.StartsWith(rootWithSeparator, _pathComparison))
        {
            throw new ArgumentException(
                $"Stored attachment file name resolves outside the attachments folder: {fileName}", nameof(fileName));
        }

        return resolved;
    }

    public bool Exists(string fileName) => File.Exists(GetFullPath(fileName));

    public long GetSize(string fileName)
    {
        FileInfo info = new(GetFullPath(fileName));
        return info.Exists ? info.Length : 0L;
    }

    public async Task<long> WriteAsync(string fileName, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        await using var staging = BeginWrite(fileName);
        await staging.Stream.WriteAsync(content, cancellationToken);

        return await staging.CommitAsync(cancellationToken);
    }

    public async Task<long> ImportAsync(string sourcePath, string fileName, CancellationToken cancellationToken = default)
    {
        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            AppConstants.FILE_STREAM_BUFFER_BYTES,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        await using var staging = BeginWrite(fileName);
        await source.CopyToAsync(staging.Stream, cancellationToken);

        return await staging.CommitAsync(cancellationToken);
    }

    public IStagingWrite BeginWrite(string fileName)
    {
        var finalPath = GetFullPath(fileName);

        Directory.CreateDirectory(paths.AttachmentsDirectory);
        Directory.CreateDirectory(paths.TempDirectory);

        // The staging name is independent of the final name so two writes racing for the same
        // final name cannot collide in tmp/, and so a leftover .part is recognisable as staging
        // rather than as a real attachment if it is ever seen.
        var stagingPath = Path.Combine(paths.TempDirectory, Guid.NewGuid().ToString("N") + STAGING_EXTENSION);

        return new StagingWrite(stagingPath, finalPath, fileName, log);
    }

    public string CreateStagingPath()
    {
        Directory.CreateDirectory(paths.TempDirectory);
        return Path.Combine(paths.TempDirectory, Guid.NewGuid().ToString("N") + STAGING_EXTENSION);
    }

    public async Task<long> CommitStagedFileAsync(string sourcePath, string fileName, CancellationToken cancellationToken = default)
    {
        var finalPath = GetFullPath(fileName);
        Directory.CreateDirectory(paths.AttachmentsDirectory);

        try
        {
            File.Move(sourcePath, finalPath, overwrite: false);
        }
        catch (IOException exception) when (IsCrossVolume(exception))
        {
            log.Info($"AttachmentFileStore - commit crosses volumes, copying - FileName={fileName}");
            await ImportAsync(sourcePath, fileName, cancellationToken);
            File.Delete(sourcePath);
        }

        return new FileInfo(finalPath).Length;
    }

    /// <summary>ERROR_NOT_SAME_DEVICE (17) on Windows, EXDEV (18) on Linux: the only failure a copy can fix.</summary>
    private static bool IsCrossVolume(IOException exception)
    {
        var code = exception.HResult & 0xFFFF;
        return OperatingSystem.IsWindows() ? code == ERROR_NOT_SAME_DEVICE : code == EXDEV;
    }

    public Stream OpenRead(string fileName) => new FileStream(
        GetFullPath(fileName),
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read,
        AppConstants.FILE_STREAM_BUFFER_BYTES,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    public void Delete(string fileName) => File.Delete(GetFullPath(fileName));

    public bool PreserveOriginal(string fileName)
    {
        var source = GetFullPath(fileName);
        var destination = GetOriginalPath(fileName);

        // Markup always saves PNG, so after the first edit of a JPEG the stored name differs from
        // the preserved one; any original for this id means the first edit already kept it.
        if (File.Exists(destination)
            || (Guid.TryParseExact(Path.GetFileNameWithoutExtension(fileName), "N", out var attachmentId)
                && FindOriginalFileName(attachmentId) != null))
        {
            return true;
        }

        if (!File.Exists(source))
        {
            return false;
        }

        Directory.CreateDirectory(paths.OriginalsDirectory);
        File.Copy(source, destination, overwrite: false);
        return true;
    }

    public string? FindOriginalFileName(Guid attachmentId)
    {
        if (!Directory.Exists(paths.OriginalsDirectory))
        {
            return null;
        }

        var prefix = attachmentId.ToString("N") + ".";
        foreach (var path in Directory.EnumerateFiles(paths.OriginalsDirectory))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && FileNameSanitizer.IsSafeStoredName(name))
            {
                return name;
            }
        }

        return null;
    }

    public Stream OpenReadOriginal(string originalFileName) => new FileStream(
        GetOriginalPath(originalFileName),
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read);

    public void DeleteOriginals(Guid attachmentId)
    {
        var name = FindOriginalFileName(attachmentId);
        while (name != null)
        {
            File.Delete(GetOriginalPath(name));
            name = FindOriginalFileName(attachmentId);
        }
    }

    /// <summary>Same name rules as the store itself: a bare id plus a lowercase extension, nothing else.</summary>
    private string GetOriginalPath(string fileName)
    {
        if (!FileNameSanitizer.IsSafeStoredName(fileName))
        {
            throw new ArgumentException($"'{fileName}' is not a stored attachment name.", nameof(fileName));
        }

        var root = Path.GetFullPath(paths.OriginalsDirectory);
        var resolved = Path.GetFullPath(Path.Combine(root, fileName));
        if (!resolved.StartsWith(root + Path.DirectorySeparatorChar, _pathComparison))
        {
            throw new ArgumentException($"'{fileName}' resolves outside the originals folder.", nameof(fileName));
        }

        return resolved;
    }

    public IReadOnlyList<string> ListFileNames()
    {
        if (!Directory.Exists(paths.AttachmentsDirectory))
        {
            return [];
        }

        List<string> fileNames = [];

        foreach (var path in Directory.EnumerateFiles(paths.AttachmentsDirectory))
        {
            fileNames.Add(Path.GetFileName(path));
        }

        return fileNames;
    }

    public int SweepOrphans(IReadOnlySet<string> keep)
    {
        if (!CanSweep("orphan attachment"))
        {
            return 0;
        }

        var candidates = CollectCandidates(
            paths.AttachmentsDirectory,
            FileNameSanitizer.IsSafeStoredName,
            keep);

        if (candidates.Count == 0)
        {
            return 0;
        }

        if (keep.Count == 0)
        {
            // Every attachment in the folder looks orphaned because the database says there are
            // none at all. That is never a reconciliation: it is a missing, replaced or
            // freshly-created database. Waiting for the next start costs nothing; sweeping here
            // would quarantine the user's entire attachment history in one go.
            log.Warn(
                "AttachmentFileStore - orphan sweep skipped - the database lists no attachments while "
                + $"Candidates={candidates.Count.ToString(CultureInfo.InvariantCulture)} files are present");
            return 0;
        }

        Directory.CreateDirectory(paths.OrphansDirectory);

        var moved = 0;

        foreach (var path in candidates)
        {
            var destination = Path.Combine(paths.OrphansDirectory, Path.GetFileName(path));

            try
            {
                // overwrite: a name can only repeat if a previous sweep quarantined the same
                // attachment, in which case the newer bytes are the ones worth keeping.
                File.Move(path, destination, overwrite: true);

                // The retention window counts from quarantine, not from when the attachment was written.
                File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
                moved++;
            }
            catch (Exception ex) when (ExceptionFilters.IsFileAccessFailure(ex))
            {
                // One locked file must not stop the rest of the sweep, and it certainly must not
                // stop the application from opening.
                log.Warn($"AttachmentFileStore - could not quarantine orphan attachment - Path={path} Error={ex.GetType().Name}");
            }
        }

        if (moved > 0)
        {
            log.Info(
                $"AttachmentFileStore - orphans quarantined - Moved={moved.ToString(CultureInfo.InvariantCulture)} "
                + $"Directory={paths.OrphansDirectory} RetentionDays={QUARANTINE_RETENTION_DAYS.ToString(CultureInfo.InvariantCulture)}");
        }

        return moved;
    }

    public int SweepThumbnails(IReadOnlySet<string> keepThumbnailNames)
    {
        if (!CanSweep("orphan thumbnail"))
        {
            return 0;
        }

        var candidates = CollectCandidates(paths.ThumbnailsDirectory, IsThumbnailName, keepThumbnailNames);

        return DeleteAll(candidates, "orphan thumbnail");
    }

    public int SweepStaging()
    {
        if (!CanSweep("aborted staging file"))
        {
            return 0;
        }

        var candidates = CollectCandidates(paths.TempDirectory, IsStagingName, keep: null);

        return DeleteAll(candidates, "aborted staging file");
    }

    public int PurgeExpiredQuarantine()
    {
        if (!Directory.Exists(paths.OrphansDirectory))
        {
            return 0;
        }

        var expiredBefore = DateTime.UtcNow.AddDays(-QUARANTINE_RETENTION_DAYS);
        List<string> expired = [];

        foreach (var path in Directory.EnumerateFiles(paths.OrphansDirectory))
        {
            if (File.GetLastWriteTimeUtc(path) <= expiredBefore)
            {
                expired.Add(path);
            }
        }

        return DeleteAll(expired, "expired quarantined attachment");
    }

    private static bool IsStagingName(string fileName) =>
        fileName.EndsWith(STAGING_EXTENSION, StringComparison.Ordinal);

    /// <summary>A thumbnail is named for its attachment id, which is a bare GUID plus <c>.png</c>.</summary>
    private static bool IsThumbnailName(string fileName) =>
        fileName.EndsWith(AppConstants.PNG_EXTENSION, StringComparison.Ordinal)
        && Guid.TryParseExact(Path.GetFileNameWithoutExtension(fileName), "N", out _);

    /// <summary>
    /// True when the data root looks like ours and is therefore safe to reconcile.
    /// </summary>
    /// <remarks>
    /// <c>NOTPAD_DATA_DIR</c> wins over every other path rule and is accepted verbatim, so a
    /// typo — or a portable install pointed at a USB stick that already holds something — can put
    /// the root on a directory full of files this application did not create. The marker turns
    /// that from silent data loss into a sweep that declines to run.
    /// </remarks>
    private bool CanSweep(string description)
    {
        if (paths.LooksLikeDataRoot())
        {
            return true;
        }

        log.Warn(
            $"AttachmentFileStore - sweep skipped - Kind={description} Root={paths.RootDirectory} "
            + "has neither the data marker nor the database, so it is not treated as ours");

        return false;
    }

    /// <summary>
    /// The files in <paramref name="directory"/> that this application could have written, are
    /// not in <paramref name="keep"/>, and are old enough to belong to a process that is gone.
    /// </summary>
    private List<string> CollectCandidates(string directory, Func<string, bool> isOurs, IReadOnlySet<string>? keep)
    {
        List<string> candidates = [];

        if (!Directory.Exists(directory))
        {
            return candidates;
        }

        var staleBefore = DateTime.UtcNow.AddHours(-SWEEP_MINIMUM_AGE_HOURS);

        foreach (var path in Directory.EnumerateFiles(directory))
        {
            var fileName = Path.GetFileName(path);

            if (!isOurs(fileName) || keep?.Contains(fileName) == true)
            {
                continue;
            }

            if (File.GetLastWriteTimeUtc(path) > staleBefore)
            {
                // Another instance may be between committing these bytes and inserting their row,
                // or still writing them. A file this young is never a crash leftover, and removing
                // it would strand a row that is about to exist.
                continue;
            }

            candidates.Add(path);
        }

        return candidates;
    }

    private int DeleteAll(List<string> filePaths, string description)
    {
        var removed = 0;

        foreach (var path in filePaths)
        {
            try
            {
                File.Delete(path);
                removed++;
            }
            catch (Exception ex) when (ExceptionFilters.IsFileAccessFailure(ex))
            {
                log.Warn($"AttachmentFileStore - could not remove {description} - Path={path} Error={ex.GetType().Name}");
            }
        }

        if (removed > 0)
        {
            log.Info($"AttachmentFileStore - swept - Kind={description} Removed={removed.ToString(CultureInfo.InvariantCulture)}");
        }

        return removed;
    }
}
