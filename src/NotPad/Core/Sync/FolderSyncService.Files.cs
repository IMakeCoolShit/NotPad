using System.Globalization;
using System.Text;

namespace NotPad.Core.Sync;

internal sealed partial class FolderSyncService
{
    private static async Task<FileSnapshot> ReadFileAsync(string full, CancellationToken cancellationToken)
    {
        FileInfo info = new(full);
        if (!info.Exists)
        {
            return FileSnapshot.Missing;
        }

        if (info.Length > AppConstants.MAX_SYNC_FILE_BYTES)
        {
            return new(Exists: true, TooLarge: true, Bytes: null, Hash: 0, info.Length, info.LastWriteTimeUtc);
        }

        var bytes = await File.ReadAllBytesAsync(full, cancellationToken);
        if (bytes.LongLength > AppConstants.MAX_SYNC_FILE_BYTES)
        {
            return new(Exists: true, TooLarge: true, Bytes: null, Hash: 0, bytes.LongLength, info.LastWriteTimeUtc);
        }

        return new(Exists: true, TooLarge: false, bytes, ContentHash.OfFileBytes(bytes), info.Length, info.LastWriteTimeUtc);
    }

    private static bool TryDecode(byte[] bytes, out string text)
    {
        try
        {
            text = _strictEncoding.GetString(ContentHash.WithoutBom(bytes));
            return true;
        }
        catch (DecoderFallbackException)
        {
            // Reported by the caller as skipped: a file that is not UTF-8 is never imported or rewritten.
            text = string.Empty;
            return false;
        }
    }

    private static async Task WriteNewFileAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None, AppConstants.FILE_STREAM_BUFFER_BYTES, FileOptions.Asynchronous);
        await stream.WriteAsync(bytes, cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static string UniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        var unique = string.Format(
            CultureInfo.InvariantCulture, UNIQUE_SUFFIX_FORMAT, Path.GetFileNameWithoutExtension(fileName), Guid.NewGuid(), Path.GetExtension(fileName));
        return Path.Combine(directory, unique);
    }

    /// <summary>A file as one pass read it.</summary>
    private readonly record struct FileSnapshot(bool Exists, bool TooLarge, byte[]? Bytes, long Hash, long Length, DateTime MtimeUtc)
    {
        public static FileSnapshot Missing { get; } = new(Exists: false, TooLarge: false, Bytes: null, Hash: 0, Length: 0, MtimeUtc: default);

        public bool SameContentAs(FileSnapshot other) =>
            Exists == other.Exists && (!Exists || (!TooLarge && !other.TooLarge && Hash == other.Hash));
    }

    /// <summary>One pass's folder, folder names and counters.</summary>
    private sealed class SyncPass(string root, string folderKey, IReadOnlyDictionary<Guid, string> folderNames)
    {
        public string Root { get; } = root;

        public string FolderKey { get; } = folderKey;

        public IReadOnlyDictionary<Guid, string> FolderNames { get; } = folderNames;

        public HashSet<Guid> Processed { get; } = [];

        public SyncProblem Problem { get; set; }

        public string? LastConflictPath { get; set; }

        public int Written { get; set; }

        public int Imported { get; set; }

        public int Conflicts { get; set; }

        public int Renamed { get; set; }

        public int Deleted { get; set; }

        public int Skipped { get; set; }

        public int Errors { get; set; }

        /// <summary>Files skipped for a reason that will not go away by itself: too large, or not UTF-8.</summary>
        public int Unsyncable { get; set; }
    }
}
