namespace NotPad.Services;

/// <summary>The only seam over the system clipboard.</summary>
/// <remarks>
/// Keeps Avalonia 12's data-transfer API confined to one implementation file. Images come back as PNG bytes
/// so a paste goes straight to <c>IAttachmentService.AddImageAsync</c> with no bitmap ownership to manage.
/// </remarks>
internal interface IClipboardService
{
    /// <summary>PNG bytes when the clipboard holds an image, otherwise null. Call on the UI thread.</summary>
    /// <remarks>
    /// An empty clipboard is null, not an exception: pressing paste with nothing to paste is a
    /// normal thing a person does and deserves an informational message at most.
    /// </remarks>
    public Task<byte[]?> TryGetImagePngAsync();

    /// <summary>Local paths of the files on the clipboard, or empty. Call on the UI thread.</summary>
    /// <remarks>Files copied from a file manager arrive here; anything without a local path is skipped.</remarks>
    public Task<IReadOnlyList<string>> TryGetFilePathsAsync();

    /// <summary>The clipboard's text, or null when it holds none or there is no clipboard. Call on the UI thread.</summary>
    public Task<string?> TryGetTextAsync();

    public Task SetTextAsync(string text);

    /// <summary>Puts PNG image bytes on the clipboard so a paste elsewhere yields the picture. False when unavailable.</summary>
    public Task<bool> SetImageAsync(ReadOnlyMemory<byte> png);

    /// <summary>Puts local files on the clipboard, so a paste in a file manager copies them all.</summary>
    /// <returns>False when the clipboard or the storage provider is unavailable, or no path resolved.</returns>
    public Task<bool> SetFilesAsync(IReadOnlyList<string> paths);

    /// <summary>False when there is no top-level window, which disables the paste commands.</summary>
    public bool IsAvailable { get; }
}
