using System.Text;

namespace NotPad.Core.Storage;

/// <summary>Keeps the quick-note box's unsent text in a file, so a crash or a closed box never loses it.</summary>
/// <remarks>
/// A file rather than a row, so saving as the user types survives a locked or repairing database. Writes are
/// serialised and atomic. A disk problem is logged (never the text) and never thrown; an oversized file is ignored,
/// not deleted.
/// </remarks>
internal sealed class QuickNoteDraftStore(IAppPaths paths, ILogSink log) : IDisposable
{
    /// <summary>The longest draft kept; the box takes no more than this, so every draft it saves can be read back.</summary>
    internal const int MAX_DRAFT_CHARS = 1_000_000;

    /// <summary>UTF-8 has at most four bytes per character, so a larger file cannot be under the character cap.</summary>
    private const long MAX_DRAFT_BYTES = MAX_DRAFT_CHARS * 4L;

    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path = Path.Combine(paths.RootDirectory, AppConstants.QUICK_NOTE_DRAFT_FILE_NAME);

    /// <summary>Saves <paramref name="text"/> as the draft; an empty text removes the draft. Never throws for a disk problem.</summary>
    public async Task SaveAsync(string text, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (text.Length == 0)
            {
                AtomicFile.TryDelete(_path);
                return;
            }

            await AtomicFile.WriteAllTextAsync(_path, text, _utf8NoBom, cancellationToken);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"QuickNoteDraftStore - draft not saved - Error={exception.GetType().Name}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The saved draft, or empty when there is none, it cannot be read, or it is too large to be one.</summary>
    public async Task<string> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            FileInfo file = new(_path);
            if (!file.Exists)
            {
                return string.Empty;
            }

            if (file.Length > MAX_DRAFT_BYTES)
            {
                log.Warn($"QuickNoteDraftStore - draft ignored, it is too large - Bytes={file.Length}");
                return string.Empty;
            }

            var text = await File.ReadAllTextAsync(_path, _utf8NoBom, cancellationToken);
            if (text.Length > MAX_DRAFT_CHARS)
            {
                log.Warn($"QuickNoteDraftStore - draft ignored, it is too large - Chars={text.Length}");
                return string.Empty;
            }

            return text;
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"QuickNoteDraftStore - draft not read - Error={exception.GetType().Name}");
            return string.Empty;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
